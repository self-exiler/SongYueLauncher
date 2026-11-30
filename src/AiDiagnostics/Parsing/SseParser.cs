using System.Text;
using System.Text.Json;

namespace AiDiagnostics.Parsing;

/// <summary>一轮 chat/completions 响应的解析结果。</summary>
internal sealed class SseRoundResult
{
    /// <summary>本轮流出的正文（工具轮次通常为空）。</summary>
    public StringBuilder Content { get; } = new();

    /// <summary>按 index 累积的 tool_calls（跨 SSE 帧分片拼接）。</summary>
    public List<ToolCallDraft> ToolCalls { get; } = [];

    /// <summary>流内 error 或 HTTP 错误文案。</summary>
    public string? Error { get; set; }

    /// <summary>是否已读到 <c>[DONE]</c>。</summary>
    public bool Done { get; set; }
}

/// <summary>一个尚未拼完的 tool_call。</summary>
internal sealed class ToolCallDraft
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public StringBuilder Arguments { get; } = new();
}

/// <summary>
/// 解析 <c>chat/completions</c> 的 SSE 帧；同时兼容「网关忽略 stream、直接回一个完整 JSON」的情形
/// （把整个响应体当作一帧传入即可，读 <c>choices[0].message</c> 而非 <c>delta</c>）。
/// </summary>
internal static class SseParser
{
    internal const int MaxFrameChars = 128 * 1024;
    private const int MaxToolCalls = 16;
    private const int MaxArgumentsChars = 64 * 1024;
    private const int MaxContentChars = 1024 * 1024;

    /// <summary>
    /// 解析单个 <c>data:</c> 负载。非 JSON / 截断半行静默丢弃，绝不让它污染回答区；
    /// 正文片段经 <paramref name="onContent"/> 实时派发，tool_calls 按 index 累积。
    /// </summary>
    public static void ParseFrame(string payload, SseRoundResult result, Action<string>? onContent = null)
    {
        if (result.Error is not null || string.IsNullOrWhiteSpace(payload)) return;
        if (payload.Length > MaxFrameChars)
        {
            result.Error = "API 响应帧过大，已停止解析。";
            return;
        }
        if (payload == "[DONE]")
        {
            result.Done = true;
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            return; // 半行 / 非 JSON 帧：留待后续帧，不进回答区
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (root.TryGetProperty("error", out var err))
            {
                result.Error = ReadError(err);
                return;
            }

            if (!root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) return;

            var first = choices[0];
            if (first.ValueKind != JsonValueKind.Object) return;
            var delta = first.TryGetProperty("delta", out var d) ? d
                : first.TryGetProperty("message", out var m) ? m
                : default;
            if (delta.ValueKind != JsonValueKind.Object) return;

            var text = ReadString(delta, "content");
            if (!string.IsNullOrEmpty(text))
            {
                if (result.Content.Length + text.Length > MaxContentChars)
                {
                    result.Error = "API 回答过长，已停止接收。";
                    return;
                }
                result.Content.Append(text);
                onContent?.Invoke(text);
            }

            if (delta.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in calls.EnumerateArray())
                {
                    AccumulateToolCall(call, result);
                    if (result.Error is not null) break;
                }
            }
        }
    }

    private static void AccumulateToolCall(JsonElement call, SseRoundResult result)
    {
        if (call.ValueKind != JsonValueKind.Object) return;
        var drafts = result.ToolCalls;
        var index = drafts.Count;
        if (call.TryGetProperty("index", out var i) &&
            (i.ValueKind != JsonValueKind.Number || !i.TryGetInt32(out index)))
        {
            result.Error = "API 返回了非法工具调用索引。";
            return;
        }
        if (index < 0 || index >= MaxToolCalls)
        {
            result.Error = "API 工具调用索引超出限制。";
            return;
        }
        while (drafts.Count <= index) drafts.Add(new ToolCallDraft());
        var draft = drafts[index];

        var id = ReadString(call, "id");
        if (draft.Id.Length + (id?.Length ?? 0) > 256)
        {
            result.Error = "API 工具调用 ID 过长。";
            return;
        }
        if (!string.IsNullOrEmpty(id)) draft.Id += id;

        if (call.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
        {
            var name = ReadString(fn, "name");
            var args = ReadString(fn, "arguments");
            if (draft.Name.Length + (name?.Length ?? 0) > 128 ||
                draft.Arguments.Length + (args?.Length ?? 0) > MaxArgumentsChars)
            {
                result.Error = "API 工具名称或参数过长。";
                return;
            }
            if (!string.IsNullOrEmpty(name)) draft.Name += name;
            if (args is not null) draft.Arguments.Append(args);
        }
    }

    private static string ReadError(JsonElement err) => err.ValueKind switch
    {
        JsonValueKind.String => err.GetString() ?? "服务端返回未知错误",
        JsonValueKind.Object => ReadString(err, "message") ?? ReadString(err, "type") ?? "服务端返回未知错误",
        _ => "服务端返回未知错误",
    };

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
