using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AiDiagnostics;

/// <summary>
/// 部分兼容网关忽略 <c>stream:true</c>，直接回 <c>application/json</c> 的完整 chat.completion。
/// OpenAI SDK 的流式读取器只认 SSE：在传输层把这类 JSON 响应改写成等价的 SSE 帧 + <c>[DONE]</c>，
/// 保持旧自研客户端「非流式 JSON 兜底」的行为；真正的 SSE 响应与其它端点原样放行。
/// </summary>
internal sealed class SseCompatHandler : DelegatingHandler
{
    internal SseCompatHandler(HttpMessageHandler innerHandler) : base(innerHandler) { }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || request.Method != HttpMethod.Post || request.RequestUri is null ||
            !request.RequestUri.AbsolutePath.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return response;
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase)) return response;
        if (mediaType.Length > 0 && !mediaType.Contains("json", StringComparison.OrdinalIgnoreCase)) return response;

        var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var sse = TryConvert(raw);
        if (sse is null)
        {
            // 不是可识别的 chat.completion JSON：原样放回，由 SDK 报错。
            response.Content = new StringContent(raw, Encoding.UTF8, mediaType.Length > 0 ? mediaType : "application/json");
            return response;
        }
        response.Content = new NonSeekableContent(sse, "text/event-stream");
        return response;
    }

    /// <summary>
    /// 把非流式 chat.completion 转成 SSE 文本；不是含 <c>choices</c> 的对象时返回 null。
    /// 支持 message.content（字符串或多段 text）与 message.tool_calls；choices 为空则视为不可转换。
    /// </summary>
    internal static string? TryConvert(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() ?? "compat" : "compat";
            var model = root.TryGetProperty("model", out var modelEl) && modelEl.ValueKind == JsonValueKind.String ? modelEl.GetString() : null;
            var created = root.TryGetProperty("created", out var createdEl) && createdEl.TryGetInt64(out var c) ? c : 0;

            var sb = new StringBuilder();
            var fallbackIndex = 0;
            foreach (var choice in choices.EnumerateArray())
            {
                if (choice.ValueKind != JsonValueKind.Object) continue;
                var choiceIndex = choice.TryGetProperty("index", out var idx) && idx.TryGetInt32(out var ix) ? ix : fallbackIndex;
                fallbackIndex++;

                var message = choice.TryGetProperty("message", out var m) ? m
                    : choice.TryGetProperty("delta", out var d) ? d : default;
                var delta = new JsonObject { ["role"] = "assistant" };
                if (message.ValueKind == JsonValueKind.Object)
                {
                    var content = ReadContent(message.TryGetProperty("content", out var ct) ? ct : default);
                    if (!string.IsNullOrEmpty(content)) delta["content"] = content;
                    if (message.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
                        delta["tool_calls"] = ReadToolCalls(toolCalls);
                }

                var finish = choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String
                    ? fr.GetString() : "stop";
                sb.Append("data: ").Append(ChunkJson(id, model, created, choiceIndex, delta, null)).Append("\n\n");
                sb.Append("data: ").Append(ChunkJson(id, model, created, choiceIndex, new JsonObject(), finish ?? "stop")).Append("\n\n");
            }
            if (sb.Length == 0) return null;

            sb.Append("data: [DONE]\n\n");
            return sb.ToString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadContent(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) return content.GetString();
        if (content.ValueKind != JsonValueKind.Array) return null;
        var sb = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object &&
                part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            {
                sb.Append(text.GetString());
            }
        }
        return sb.ToString();
    }

    private static JsonArray ReadToolCalls(JsonElement toolCalls)
    {
        var array = new JsonArray();
        var i = 0;
        foreach (var call in toolCalls.EnumerateArray())
        {
            if (call.ValueKind != JsonValueKind.Object) continue;
            var item = new JsonObject { ["index"] = i++, ["type"] = "function" };
            if (call.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String) item["id"] = id.GetString();
            if (call.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
            {
                var function = new JsonObject();
                if (fn.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String) function["name"] = name.GetString();
                if (fn.TryGetProperty("arguments", out var args))
                    function["arguments"] = args.ValueKind == JsonValueKind.String ? args.GetString() : args.GetRawText();
                item["function"] = function;
            }
            array.Add(item);
        }
        return array;
    }

    private static string ChunkJson(string id, string? model, long created, int index, JsonObject delta, string? finishReason)
    {
        var chunk = new JsonObject
        {
            ["id"] = id,
            ["object"] = "chat.completion.chunk",
            ["created"] = created,
            ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = index,
                ["delta"] = delta,
                ["finish_reason"] = finishReason,
            }),
        };
        return chunk.ToJsonString();
    }

    /// <summary>合成 SSE 必须走不可寻址的流：SDK 的 SSE 读取器按真实网络流（CanSeek=false）的前提工作。</summary>
    private sealed class NonSeekableContent : HttpContent
    {
        private readonly byte[] _bytes;

        public NonSeekableContent(string text, string mediaType)
        {
            _bytes = Encoding.UTF8.GetBytes(text);
            Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(_bytes, 0, _bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = _bytes.Length;
            return true;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new NonSeekableStream(_bytes));
    }

    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    }
}