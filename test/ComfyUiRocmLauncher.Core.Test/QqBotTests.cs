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
        var pipeline = new BotPipeline(settings, Workspace.Load(), new JobQueue(), new ComfyClient(http, settings.Comfy, _root), channel);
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
        Assert.Equal("http://127.0.0.1:9001", QqBotWorkspace.RuntimeSettings(loaded, "fixture secret").Comfy.BaseUrl);
        Assert.DoesNotContain("fixture secret", File.ReadAllText(Path.Combine(_root, "config.json")));
    }

    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    public void Dispose() => PathHelpers.TryDeleteDirectory(_root);

    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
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
