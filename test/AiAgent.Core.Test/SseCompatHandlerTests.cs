using System.Text.Json;

namespace AiDiagnostics.Test;

/// <summary>非流式 JSON 响应 → SSE 帧的兜底转换（部分网关忽略 stream:true）。</summary>
public class SseCompatHandlerTests
{
    private static List<string> Frames(string sse) => sse
        .Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
        .Select(block => block.StartsWith("data: ", StringComparison.Ordinal) ? block[6..] : block)
        .ToList();

    [Fact]
    public void TryConvert_MessageContent_EmitsDeltaThenFinishThenDone()
    {
        var sse = SseCompatHandler.TryConvert(
            """{"id":"chatcmpl-1","object":"chat.completion","created":1700000000,"model":"model-x","choices":[{"index":0,"message":{"role":"assistant","content":"完整回答"},"finish_reason":"stop"}]}""");

        Assert.NotNull(sse);
        var frames = Frames(sse!);
        Assert.Equal("[DONE]", frames[^1]);
        using var first = JsonDocument.Parse(frames[0]);
        Assert.Equal("model-x", first.RootElement.GetProperty("model").GetString());
        var choice = first.RootElement.GetProperty("choices")[0];
        Assert.Equal("完整回答", choice.GetProperty("delta").GetProperty("content").GetString());
        Assert.Equal(JsonValueKind.Null, choice.GetProperty("finish_reason").ValueKind);
        using var finish = JsonDocument.Parse(frames[1]);
        Assert.Equal("stop", finish.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
    }

    [Fact]
    public void TryConvert_ContentParts_ConcatenatesTextParts()
    {
        var sse = SseCompatHandler.TryConvert(
            """{"choices":[{"index":0,"message":{"content":[{"type":"text","text":"甲"},{"type":"image_url"},{"type":"text","text":"乙"}]},"finish_reason":"stop"}]}""");

        using var first = JsonDocument.Parse(Frames(sse!)[0]);
        Assert.Equal("甲乙", first.RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("content").GetString());
    }

    [Fact]
    public void TryConvert_ToolCalls_EmitsIndexedFunctionDeltas()
    {
        var sse = SseCompatHandler.TryConvert(
            """{"choices":[{"index":0,"message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"webfetch","arguments":"{\"url\":\"https://example.com\"}"}}]},"finish_reason":"tool_calls"}]}""");

        using var first = JsonDocument.Parse(Frames(sse!)[0]);
        var delta = first.RootElement.GetProperty("choices")[0].GetProperty("delta");
        Assert.False(delta.TryGetProperty("content", out _));
        var call = delta.GetProperty("tool_calls")[0];
        Assert.Equal(0, call.GetProperty("index").GetInt32());
        Assert.Equal("call_1", call.GetProperty("id").GetString());
        Assert.Equal("function", call.GetProperty("type").GetString());
        Assert.Equal("webfetch", call.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("""{"url":"https://example.com"}""", call.GetProperty("function").GetProperty("arguments").GetString());
        using var finish = JsonDocument.Parse(Frames(sse!)[1]);
        Assert.Equal("tool_calls", finish.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
    }

    [Theory]
    [InlineData("""{"object":"list","data":[]}""")]
    [InlineData("""{"choices":[]}""")]
    [InlineData("<html>gateway error</html>")]
    [InlineData("")]
    public void TryConvert_NonChatPayloads_ReturnNull(string json) =>
        Assert.Null(SseCompatHandler.TryConvert(json));
}