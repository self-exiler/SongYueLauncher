using System.Text;
using System.Text.Json.Nodes;
using QqComfyBot.Config;

namespace QqComfyBot.Comfy;

public sealed record ComfyImage(string FilePath, string FileName, long Bytes);

/// <summary>
/// ComfyUI HTTP 客户端。
///
/// 用轮询 /history 而不是订阅 /ws: 队列已经是全局串行, 一次只有一个任务在跑,
/// 也不需要给群友推中途进度(会白吃掉被动回复额度), 所以轮询足够且远比 WS 稳。
/// </summary>
public sealed class ComfyClient
{
    private readonly HttpClient _http;
    private readonly ComfySettings _settings;
    private readonly string _outputDir;
    private const int MaxImageBytes = 16 * 1024 * 1024;

    public ComfyClient(HttpClient http, ComfySettings settings, string root)
    {
        _http = http;
        _settings = settings;
        _outputDir = Path.Combine(root, "output");
    }

    private string BaseUrl => _settings.BaseUrl.TrimEnd('/');

    public async Task<IReadOnlyList<ComfyImage>> RunAsync(
        string apiPromptJson,
        int timeoutSeconds,
        int maxImages,
        CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try { return await RunCoreAsync(apiPromptJson, maxImages, deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"等待 ComfyUI 执行超时（{timeoutSeconds}s）。");
        }
    }

    private async Task<IReadOnlyList<ComfyImage>> RunCoreAsync(string apiPromptJson, int maxImages, CancellationToken ct)
    {
        var promptId = await SubmitAsync(apiPromptJson, ct).ConfigureAwait(false);
        Log.Info("comfy", $"已提交 prompt_id={promptId}, 等待执行");

        JsonNode entry;

        while (true)
        {
            await Task.Delay(_settings.PollIntervalMs, ct).ConfigureAwait(false);

            var history = await GetJsonAsync($"{BaseUrl}/history/{Uri.EscapeDataString(promptId)}", ct).ConfigureAwait(false);
            if (history is JsonObject obj && obj.TryGetPropertyValue(promptId, out var node) && node is JsonObject)
            {
                entry = node;
                break;
            }
        }

        var status = entry["status"]?["status_str"]?.GetValue<string>();
        if (string.Equals(status, "error", StringComparison.OrdinalIgnoreCase))
        {
            var detail = entry["status"]?["messages"]?.ToJsonString() ?? "(无详情)";
            throw new InvalidOperationException($"ComfyUI 执行失败: {Truncate(detail, 500)}");
        }

        var refs = ExtractImages(entry);
        if (refs.Count == 0)
            throw new InvalidOperationException(
                "ComfyUI 执行完成但没有产出图片。检查工作流是否缺少 SaveImage 节点(PreviewImage 的产物不会进 history outputs)。");

        Directory.CreateDirectory(_outputDir);
        var results = new List<ComfyImage>();

        foreach (var reference in refs.Take(Math.Max(1, maxImages)))
        {
            var path = await DownloadAsync(reference, ct).ConfigureAwait(false);
            var info = new FileInfo(path);
            results.Add(new ComfyImage(path, info.Name, info.Length));
            Log.Info("comfy", $"已取图 {info.Name} ({info.Length / 1024}KB)");
        }

        return results;
    }

    private async Task<string> SubmitAsync(string apiPromptJson, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["prompt"] = JsonNode.Parse(apiPromptJson),
            ["client_id"] = _settings.ClientId,
        };

        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync($"{BaseUrl}/prompt", content, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"提交工作流失败 HTTP {(int)response.StatusCode}: {Truncate(text, 800)}");

        var node = JsonNode.Parse(text)!;
        var promptId = node["prompt_id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(promptId))
            throw new InvalidOperationException($"提交工作流响应缺少 prompt_id: {Truncate(text, 400)}");

        if (node["node_errors"] is JsonObject errors && errors.Count > 0)
            throw new InvalidOperationException($"工作流校验未通过: {Truncate(errors.ToJsonString(), 800)}");

        return promptId;
    }

    private static List<(string Filename, string Subfolder, string Type)> ExtractImages(JsonNode entry)
    {
        var list = new List<(string, string, string)>();
        if (entry["outputs"] is not JsonObject outputs) return list;

        foreach (var (_, node) in outputs)
        {
            if (node?["images"] is not JsonArray images) continue;
            foreach (var image in images)
            {
                var filename = image?["filename"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(filename)) continue;
                list.Add((
                    filename,
                    image?["subfolder"]?.GetValue<string>() ?? "",
                    image?["type"]?.GetValue<string>() ?? "output"));
            }
        }

        return list;
    }

    private async Task<string> DownloadAsync((string Filename, string Subfolder, string Type) reference, CancellationToken ct)
    {
        var url = $"{BaseUrl}/view?filename={Uri.EscapeDataString(reference.Filename)}" +
                  $"&subfolder={Uri.EscapeDataString(reference.Subfolder)}" +
                  $"&type={Uri.EscapeDataString(reference.Type)}";

        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxImageBytes) throw new InvalidOperationException("ComfyUI 图片超过 16 MB。");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var buffer = new byte[64 * 1024];
        for (int count; (count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0;)
        {
            if (bytes.Length + count > MaxImageBytes) throw new InvalidOperationException("ComfyUI 图片超过 16 MB。");
            bytes.Write(buffer, 0, count);
        }

        var extension = Path.GetExtension(reference.Filename).ToLowerInvariant();
        if (extension is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".gif"))
            throw new InvalidOperationException("ComfyUI 返回了不支持的图片文件名。");
        var safeName = $"{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}{extension}";
        var path = Path.Combine(_outputDir, safeName);
        try { await File.WriteAllBytesAsync(path, bytes.ToArray(), ct).ConfigureAwait(false); }
        catch
        {
            try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        return path;
    }

    private async Task<JsonNode?> GetJsonAsync(string url, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }
        catch (HttpRequestException)
        {
            return null; // ComfyUI 还没起来 / 正在重启, 交给外层超时处理
        }
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "...";
}
