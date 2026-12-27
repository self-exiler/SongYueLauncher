using System.Net;
using System.Text.Json;
using AiDiagnostics.Tools;

namespace AiDiagnostics.Test;

/// <summary>
/// 拆除自研 HTTP 客户端后保留的协议辅助（地址归一化、错误文案折算）与 SSRF 入口校验。
/// </summary>
public class AiHttpTests
{
    [Theory]
    [InlineData("https://api.example.com/v1", "", "https://api.example.com/v1/")]
    [InlineData("https://api.example.com/v1/", "models", "https://api.example.com/v1/models")]
    [InlineData("https://api.example.com", "models", "https://api.example.com/v1/models")]
    [InlineData("https://api.example.com/", "chat/completions", "https://api.example.com/v1/chat/completions")]
    [InlineData("https://api.example.com/v1", "chat/completions", "https://api.example.com/v1/chat/completions")]
    public void BuildUrl_NormalizesTrailingSlashAndVersionPrefix(string baseUrl, string path, string expected) =>
        Assert.Equal(expected, AiHttp.BuildUrl(baseUrl, path));

    [Theory]
    [InlineData("ftp://api.example.com/v1")]
    [InlineData("not a url")]
    [InlineData("https://user:pass@api.example.com/v1")]
    [InlineData("https://api.example.com/v1?x=1")]
    [InlineData("https://api.example.com/v1#frag")]
    public void BuildUrl_RejectsUnsafeOrUnsupportedBaseUrls(string baseUrl) =>
        Assert.Throws<InvalidOperationException>(() => AiHttp.BuildUrl(baseUrl, "models"));

    [Fact]
    public void FormatHttpError_NotFound_KeepsLegacyHint()
    {
        var text = AiHttp.FormatHttpError(HttpStatusCode.NotFound, "not found");
        Assert.Contains("端点路径错误", text);
        Assert.Contains("HTTP 404", text);
        Assert.Contains("not found", text);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, 401, "API Key 无效或无权限")]
    [InlineData(HttpStatusCode.Forbidden, 403, "API Key 无效或无权限")]
    [InlineData(HttpStatusCode.TooManyRequests, 429, "请求过于频繁或额度不足")]
    [InlineData(HttpStatusCode.InternalServerError, 500, "API 服务端错误")]
    [InlineData(HttpStatusCode.BadRequest, 400, "API 请求失败")]
    public void FormatHttpError_MapsStatusToReadableHint(HttpStatusCode code, int expectedCode, string expectedHint)
    {
        var text = AiHttp.FormatHttpError(code, """{"error":{"message":"detail-x"}}""");
        Assert.Contains($"{expectedHint}（HTTP {expectedCode}）：detail-x", text);
    }

    [Theory]
    [InlineData("""{"error":{"message":"a"}}""", "a")]
    [InlineData("""{"error":"b"}""", "b")]
    [InlineData("""{"message":"c"}""", "c")]
    public void ReadErrorMessage_ExtractsOpenAiShapes(string body, string expected) =>
        Assert.Equal(expected, AiHttp.ReadErrorMessage(body));

    [Theory]
    [InlineData("<html>oops</html>")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("""{"error":[]}""")]
    [InlineData("""{"error":{"message":123}}""")]
    [InlineData("""["error"]""")]
    [InlineData("""{"error":"unterminated""")]
    public void ReadErrorMessage_ReturnsNullForNonErrorShapes(string body) =>
        Assert.Null(AiHttp.ReadErrorMessage(body));

    [Fact]
    public void FormatHttpError_TruncatesLongPlainTextToFirstLine()
    {
        var body = new string('x', 400) + "\nsecond";
        var text = AiHttp.FormatHttpError(HttpStatusCode.BadGateway, body);
        Assert.Contains("API 服务端错误（HTTP 502）：" + new string('x', 300), text);
        Assert.DoesNotContain("second", text);
    }

    [Fact]
    public void FormatHttpError_EmptyBody_PrintsPlaceholder()
    {
        var text = AiHttp.FormatHttpError(HttpStatusCode.BadGateway, "");
        Assert.Contains("（无响应内容）", text);
    }

    [Theory]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://localhost:8188/")]
    [InlineData("http://192.168.1.1/")]
    [InlineData("http://[::1]/")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("ftp://example.com/")]
    public async Task WebFetch_RejectsLocalAndPrivateUrls_WithoutRequest(string url)
    {
        var requests = 0;
        using var handler = new NeverCalledHandler(() => requests++);
        using var fetch = new WebFetchTool(1000, handler);

        var result = await fetch.ExecuteAsync(JsonSerializer.Serialize(new { url }), default);

        Assert.Contains("error", result);
        Assert.Equal(0, requests);
    }

    private sealed class NeverCalledHandler(Action onCall) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onCall();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}