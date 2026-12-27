using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.QqBot;
using ComfyUiRocmLauncher.Core.QqBot.Comfy;
using ComfyUiRocmLauncher.Core.QqBot.Config;
using ComfyUiRocmLauncher.Core.QqBot.Pipeline;
using ComfyUiRocmLauncher.Core.QqBot.Qq;
using ComfyUiRocmLauncher.Core.Services;

namespace ComfyUiRocmLauncher.Core.Test;

[Collection("QqBot static state")]
public class QqBotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "songyue-qqbot-test-" + Guid.NewGuid().ToString("N"));
    private readonly BotLogLevel _oldLevel = BotLog.MinLevel;
    private readonly TimeSpan _oldThrottle = QqBotService.MinRestartInterval;

    public QqBotTests()
    {
        Directory.CreateDirectory(_root);
        QqBotService.MinRestartInterval = TimeSpan.Zero;
    }

    public void Dispose()
    {
        BotLog.MinLevel = _oldLevel;
        QqBotService.MinRestartInterval = _oldThrottle;
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void AppConfig序列化只落盘密文且QqBot配置完整恢复()
    {
        var root = Path.Combine(_root, "appdata");
        var service = new ConfigService(root);
        var config = new AppConfig();
        config.QqBot.AppId = "123456";
        config.QqBot.AppSecretCipher = "DPAPI-CIPHER-BASE64";
        config.QqBot.Environment = "production";
        config.QqBot.FollowLauncherAddress = false;
        config.QqBot.ComfyBaseUrl = "127.0.0.1:9000";
        config.QqBot.MaxImagesPerJob = 99;
        config.QqBot.MaxWaiting = -5;
        service.Save(config);

        var raw = File.ReadAllText(Path.Combine(root, "config.json"));
        Assert.DoesNotContain("plain-secret", raw, StringComparison.Ordinal);

        var loaded = new ConfigService(root).Load();
        Assert.Equal("123456", loaded.QqBot.AppId);
        Assert.Equal("DPAPI-CIPHER-BASE64", loaded.QqBot.AppSecretCipher);
        Assert.Equal("prod", loaded.QqBot.Environment);
        Assert.Equal(3, loaded.QqBot.MaxImagesPerJob);
        Assert.Equal(0, loaded.QqBot.MaxWaiting);

        var runtime = loaded.QqBot.ToBotSettings("plain-secret", "http://127.0.0.1:8188");
        Assert.Equal("plain-secret", runtime.Qq.AppSecret);
        Assert.Equal("http://127.0.0.1:9000", runtime.Comfy.BaseUrl);
        Assert.Equal("https://api.sgroup.qq.com", runtime.ResolveQqApiBase());

        loaded.QqBot.FollowLauncherAddress = true;
        var follow = loaded.QqBot.ToBotSettings("s", "https://127.0.0.1:9443");
        Assert.Equal("https://127.0.0.1:9443", follow.Comfy.BaseUrl);
        Assert.Equal("https://sandbox.api.sgroup.qq.com", new BotSettings { Environment = "sandbox" }.ResolveQqApiBase());
    }

    [Fact]
    public void AppConfig旧文件缺少qqBot节点时自动初始化()
    {
        var root = Path.Combine(_root, "legacy");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "config.json"), "{\"ComfyUiDir\":\"C:\\\\Comfy\"}");
        var cfg = new ConfigService(root).Load();
        Assert.NotNull(cfg.QqBot);
        Assert.True(cfg.QqBot.FollowLauncherAddress);
        Assert.Equal(2, cfg.QqBot.MaxWaiting);
    }

    [Fact]
    public void 工作流目录不存在时首次保存自动建目录并可回读()
    {
        var templateRel = "workflows/cat.api.json";
        var templateAbs = Path.Combine(_root, "workflows", "cat.api.json");
        Directory.CreateDirectory(Path.GetDirectoryName(templateAbs)!);
        File.WriteAllText(templateAbs, ApiTemplateJson);

        var definition = new WorkflowDefinition
        {
            Command = "cat",
            DisplayName = "橘猫",
            TemplateRelative = templateRel,
            TemplatePath = templateAbs,
            EstimatedSeconds = 45,
            TimeoutSeconds = 300,
            Patches =
            [
                new WorkflowPatch { Path = "11.inputs.text", From = "prompt" },
                new WorkflowPatch { Path = "22.inputs.seed", From = "seed" },
                new WorkflowPatch { Path = "33.inputs.batch_size", Value = JsonValue.Create(1) },
            ],
            TemplateJson = ApiTemplateJson,
        };

        var jsonPath = Path.Combine(_root, "config", "workflows.json");
        Assert.False(File.Exists(jsonPath));
        WorkflowRegistry.Save(_root, [definition]);
        Assert.True(File.Exists(jsonPath));

        var loaded = WorkflowRegistry.Load(_root);
        Assert.Single(loaded.All);
        Assert.True(loaded.TryGet("CAT", out var found));
        var prompt = loaded.BuildPrompt(found!, new WorkflowInputs { Prompt = "an orange cat", Seed = 123456L });
        var root = JsonNode.Parse(prompt)!;
        Assert.Equal("an orange cat", root["11"]?["inputs"]?["text"]?.GetValue<string>());
        Assert.Equal(123456L, root["22"]?["inputs"]?["seed"]?.GetValue<long>());
        Assert.Equal(1, root["33"]?["inputs"]?["batch_size"]?.GetValue<int>());

        // 保存空列表也允许（便于先把凭据配好再加工作流），保留原 defaults。
        var edited = File.ReadAllText(jsonPath).Replace("\"estimatedSeconds\": 90", "\"estimatedSeconds\": 77");
        File.WriteAllText(jsonPath, edited);
        WorkflowRegistry.Save(_root, []);
        Assert.Empty(WorkflowRegistry.Load(_root).All);
        Assert.Contains("\"estimatedSeconds\": 77", File.ReadAllText(jsonPath), StringComparison.Ordinal);
    }

    [Fact]
    public void 缺失注册表允许空载且越界模板路径被拒绝()
    {
        Assert.Empty(WorkflowRegistry.Load(_root, allowMissing: true).All);
        Assert.Throws<FileNotFoundException>(() => WorkflowRegistry.Load(_root, allowMissing: false));

        var outside = Path.Combine(Path.GetDirectoryName(_root)!, Path.GetFileName(_root) + "-outside.json");
        File.WriteAllText(outside, ApiTemplateJson);
        try
        {
            var configDir = Path.Combine(_root, "config");
            Directory.CreateDirectory(configDir);
            File.WriteAllText(Path.Combine(configDir, "workflows.json"), """
                { "commands": { "evil": { "template": "../outside.json", "patches": [] } } }
                """.Replace("../outside.json", $"../{Path.GetFileName(outside)}"));
            Assert.Throws<InvalidOperationException>(() => WorkflowRegistry.Load(_root));
        }
        finally
        {
            if (File.Exists(outside)) File.Delete(outside);
        }
    }

    [Fact]
    public void 工作流保存拒绝UI格式与错误注入点()
    {
        Assert.Throws<InvalidOperationException>(() => WorkflowRegistry.Validate(new WorkflowDefinition
        {
            Command = "ui",
            TemplateJson = "{\"nodes\":[{\"id\":1}]}",
            Patches = [],
        }));
        Assert.Throws<InvalidOperationException>(() => WorkflowRegistry.Validate(new WorkflowDefinition
        {
            Command = "bad",
            TemplateJson = ApiTemplateJson,
            Patches = [new WorkflowPatch { Path = "99.inputs.missing", From = "prompt" }],
        }));
        Assert.Throws<InvalidOperationException>(() => WorkflowRegistry.Validate(new WorkflowDefinition
        {
            Command = "badfrom",
            TemplateJson = ApiTemplateJson,
            Patches = [new WorkflowPatch { Path = "11.inputs.text", From = "unknown" }],
        }));
    }

    [Fact]
    public void 注入点探测识别标题与回退文本节点()
    {
        var detection = WorkflowInspector.Detect(ApiTemplateJson);
        Assert.Equal("11.inputs.text", detection.PositivePath);
        Assert.Equal("12.inputs.text", detection.NegativePath);
        Assert.False(detection.PositiveGuessed);
        Assert.Equal("22.inputs.seed", detection.SeedPath);
        Assert.Equal("33.inputs.batch_size", detection.BatchPath);

        var modern = WorkflowInspector.Detect("""
            { "5": { "class_type": "CustomTextEncode", "inputs": { "text": "x" }, "_meta": { "title": "正向提示词" } },
              "6": { "class_type": "KSampler", "inputs": { "noise_seed": 0 } } }
            """);
        Assert.Equal("5.inputs.text", modern.PositivePath);
        Assert.Equal("6.inputs.noise_seed", modern.SeedPath);
    }

    [Fact]
    public void 指令解析处理前缀艾特与禁用工作流()
    {
        var registry = MakeRegistry();
        Assert.True(CommandParser.Parse("<@!123>  hello world", registry).Workflow is not null);
        var noPrefix = CommandParser.Parse("闲聊几句", registry, "/");
        Assert.True(noPrefix.Ignored);
        Assert.True(CommandParser.Parse("/", registry, "/").IsHelp);

        var disabledRegistry = WorkflowRegistry.Create(
        [
            new WorkflowDefinition { Command = "off", Enabled = false, TemplateJson = ApiTemplateJson },
        ]);
        Assert.False(CommandParser.Parse("off cat", disabledRegistry).Error is null);
        Assert.DoesNotContain("off 提示词", CommandParser.BuildHelpText(disabledRegistry), StringComparison.Ordinal);
    }

    [Fact]
    public async Task 队列优先同工作流且支持零排队上限()
    {
        var queue = new JobQueue();
        Assert.False(queue.TryEnqueue(Job("a"), 0, out var pos0));
        Assert.Equal(-1, pos0);

        Assert.True(queue.TryEnqueue(Job("a"), 5, out _));
        Assert.True(queue.TryEnqueue(Job("b"), 5, out _));
        Assert.True(queue.TryEnqueue(Job("a"), 5, out _));

        var first = await queue.DequeueAsync(CancellationToken.None);
        Assert.Equal("a", first.Workflow.Command);
        var second = await queue.DequeueAsync(CancellationToken.None);
        Assert.Equal("a", second.Workflow.Command);
    }

    [Fact]
    public async Task 流水线按时间预算拒绝超长排队并完整执行一次模拟()
    {
        var replies = new List<string>();
        var channel = new CallbackReplyChannel(
            (target, text, _) => { replies.Add(text); return Task.CompletedTask; },
            (target, image, _) => { replies.Add("IMAGE:" + Path.GetFileName(image.FilePath)); return Task.CompletedTask; });
        var handler = new FakeComfyHandler();
        using var http = new HttpClient(handler);
        var settings = new BotSettings { Comfy = new ComfySettings { OutputDir = Path.Combine(_root, "out"), PollIntervalMs = 200 } };
        settings.Normalize();
        var queue = new JobQueue();
        var registry = MakeRegistry();
        var pipeline = new BotPipeline(settings, registry, queue, new ComfyClient(http, settings.Comfy, _root), channel);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var worker = Task.Run(() => pipeline.WorkerLoopAsync(cts.Token));

        // C2C 窗口默认 3600s，这里把窗口收窄到 80s，强制触发预算守卫。
        settings.Pipeline.DirectWindowSeconds = 80;
        settings.Pipeline.SafetyMarginSeconds = 10;
        await pipeline.SimulateAsync("hello 预算太长", cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(handler.PromptBodies);
        Assert.Contains(replies, r => r.Contains("时间") || r.Contains("接不了") || r.Contains("超时"));

        replies.Clear();
        settings.Pipeline.DirectWindowSeconds = 3600;
        await pipeline.SimulateAsync("<@123> hello 一只橘猫", cts.Token).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(handler.PromptBodies);
        var sentPrompt = JsonNode.Parse(handler.PromptBodies[0])?["prompt"]?["11"]?["inputs"]?["text"]?.GetValue<string>();
        Assert.Equal("一只橘猫", sentPrompt);
        Assert.Contains(replies, r => r.StartsWith("IMAGE:", StringComparison.Ordinal));

        cts.Cancel();
        try { await worker; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task BotHost配置缺失时进入Failed且Stop幂等()
    {
        await using var host = new BotHost(_root, new BotSettings(), MakeRegistry(), Path.Combine(_root, "logs"));
        await host.StartAsync();
        Assert.Equal(BotState.Failed, host.State);
        Assert.False(string.IsNullOrWhiteSpace(host.LastError));
        await host.StopAsync();
        Assert.Equal(BotState.Stopped, host.State);
        await host.StopAsync();
    }

    [Fact]
    public async Task 回复超窗直接丢弃不发HTTP请求()
    {
        var calls = 0;
        using var http = new HttpClient(new DelegateHandler(_ => { calls++; return new HttpResponseMessage(HttpStatusCode.OK); }));
        var settings = new BotSettings();
        var tokens = new TokenProvider(http, settings.Qq);
        var api = new ChatApi(http, tokens, settings);
        var channel = new QqReplyChannel(api, settings.Pipeline);
        var target = new MessageTarget
        {
            Kind = ChatKind.Group,
            ConversationOpenId = "g",
            MessageId = "m",
            ReceivedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
        };
        await channel.SendTextAsync(target, "late", CancellationToken.None);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void 网关帧源生成反序列化可用()
    {
        var frame = JsonSerializer.Deserialize("{\"op\":0,\"s\":42,\"t\":\"READY\",\"d\":{\"session_id\":\"abc\"}}",
            BotJsonContext.Default.DispatchFrame);
        Assert.NotNull(frame);
        Assert.Equal(0, frame!.Op);
        Assert.Equal(42, frame.Seq);
        Assert.Equal("READY", frame.Type);
        Assert.Equal("abc", frame.Data?["session_id"]?.GetValue<string>());
    }

    [Fact]
    public void 工作流注册表拒绝内置帮助保留字指令名()
    {
        foreach (var reserved in new[] { "help", "/help", "HELP", "帮助", " help " })
        {
            Assert.True(WorkflowRegistry.IsReservedCommand(reserved));
            Assert.Throws<InvalidOperationException>(() => WorkflowRegistry.Create(
            [
                new WorkflowDefinition { Command = reserved, TemplateJson = ApiTemplateJson },
            ]));
        }

        Assert.False(WorkflowRegistry.IsReservedCommand("myhelp"));
        Assert.False(WorkflowRegistry.IsReservedCommand("anima"));
    }

    [Fact]
    public async Task 停止服务可立即打断8秒节流等待()
    {
        QqBotService.MinRestartInterval = TimeSpan.FromSeconds(30);
        var settings = new BotSettings
        {
            Qq = new QqSettings { AppId = "test-app", AppSecret = "test-secret" },
            Comfy = new ComfySettings { BaseUrl = "http://127.0.0.1:9" },
        };
        var registry = MakeRegistry();
        await using var service = new QqBotService(_root);

        await service.StartAsync(settings, registry);
        Assert.Equal(BotState.Running, service.State);

        var restartTask = service.RestartAsync(settings, registry);
        await Task.Delay(200);
        Assert.False(restartTask.IsCompleted);
        Assert.Contains("等待", service.StatusText);

        await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await restartTask.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(BotState.Stopped, service.State);
    }

    private static string ApiTemplateJson => """
        {
          "11": { "class_type": "CLIPTextEncode", "inputs": { "text": "orig" }, "_meta": { "title": "Positive" } },
          "12": { "class_type": "CLIPTextEncode", "inputs": { "text": "neg" }, "_meta": { "title": "Negative" } },
          "22": { "class_type": "KSampler", "inputs": { "seed": 1 } },
          "33": { "class_type": "EmptyLatentImage", "inputs": { "batch_size": 4 } }
        }
        """;

    private static WorkflowRegistry MakeRegistry() => WorkflowRegistry.Create(
    [
        new WorkflowDefinition
        {
            Command = "hello",
            DisplayName = "测试画",
            EstimatedSeconds = 120,
            TimeoutSeconds = 5,
            TemplateJson = ApiTemplateJson,
            Patches =
            [
                new WorkflowPatch { Path = "11.inputs.text", From = "prompt" },
                new WorkflowPatch { Path = "22.inputs.seed", From = "seed" },
            ],
        },
    ]);

    private static RenderJob Job(string command)
    {
        var def = new WorkflowDefinition { Command = command, TemplateJson = ApiTemplateJson };
        return new RenderJob
        {
            Kind = ChatKind.C2C,
            ConversationOpenId = "c",
            MessageId = Guid.NewGuid().ToString("N"),
            ReceivedAt = DateTimeOffset.UtcNow,
            Workflow = def,
            Prompt = "x",
            Seed = 1,
        };
    }

    private sealed class FakeComfyHandler : HttpMessageHandler
    {
        public List<string> PromptBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path == "/prompt")
            {
                PromptBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"prompt_id\":\"p1\",\"node_errors\":{}}", Encoding.UTF8, "application/json"),
                };
            }
            if (path == "/history/p1")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"p1\":{\"status\":{\"status_str\":\"success\"},\"outputs\":{\"9\":{\"images\":[{\"filename\":\"a.png\",\"subfolder\":\"\",\"type\":\"output\"}]}}}}", Encoding.UTF8, "application/json"),
                };
            }
            if (path == "/view")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3 }) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request));
    }
}
