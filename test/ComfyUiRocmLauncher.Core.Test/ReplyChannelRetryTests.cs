using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ComfyUiRocmLauncher.Core.QqBot;
using ComfyUiRocmLauncher.Core.QqBot.Config;
using ComfyUiRocmLauncher.Core.QqBot.Pipeline;
using ComfyUiRocmLauncher.Core.QqBot.Qq;

namespace ComfyUiRocmLauncher.Core.Test;

[Collection("QqBot static state")]
public sealed class ReplyChannelRetryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "songyue-reply-retry-test-" + Guid.NewGuid().ToString("N"));

    public ReplyChannelRetryTests()
    {
        Directory.CreateDirectory(_root);
        BotLog.ConfigureDirectory(_root);
    }

    public void Dispose()
    {
        BotLog.ConfigureDirectory(string.Empty);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task 文本回复遇瞬时500只重试一次且复用原msg_seq()
    {
        var seqs = new List<int>();
        var messageCalls = 0;
        using var http = new HttpClient(new DelegateHandler(request =>
        {
            if (request.RequestUri!.AbsoluteUri.Contains("getAppAccessToken", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, """{"access_token":"token","expires_in":7200}""");

            var body = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!;
            seqs.Add(body["msg_seq"]!.GetValue<int>());
            messageCalls++;
            return messageCalls == 1
                ? Json(HttpStatusCode.InternalServerError, """{"code":500,"message":"upstream"}""")
                : Json(HttpStatusCode.OK, """{"id":"sent"}""");
        }));
        var channel = CreateChannel(http);

        await channel.SendTextAsync(NewTarget(), "hello", CancellationToken.None);

        Assert.Equal(2, messageCalls);
        Assert.Equal(new[] { 1, 1 }, seqs);
    }

    [Fact]
    public async Task 文本回复遇不可重试的400不重试()
    {
        var messageCalls = 0;
        using var http = new HttpClient(new DelegateHandler(request =>
        {
            if (request.RequestUri!.AbsoluteUri.Contains("getAppAccessToken", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, """{"access_token":"token","expires_in":7200}""");

            messageCalls++;
            return Json(HttpStatusCode.BadRequest, """{"code":400,"message":"bad request"}""");
        }));
        var channel = CreateChannel(http);

        await Assert.ThrowsAsync<QqApiException>(() =>
            channel.SendTextAsync(NewTarget(), "hello", CancellationToken.None));

        Assert.Equal(1, messageCalls);
    }

    private static QqReplyChannel CreateChannel(HttpClient http)
    {
        var settings = new BotSettings
        {
            Environment = "sandbox",
            Qq = new QqSettings
            {
                AppId = "app",
                AppSecret = "secret",
                ApiBase = "https://api.example.test",
            },
        };
        var api = new ChatApi(http, new TokenProvider(http, settings.Qq), settings);
        return new QqReplyChannel(api, new PipelineSettings());
    }

    private static MessageTarget NewTarget() => new()
    {
        Kind = ChatKind.Group,
        ConversationOpenId = "group-openid",
        MessageId = "msg-1",
        ReceivedAt = DateTimeOffset.UtcNow,
    };

    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request));
    }
}