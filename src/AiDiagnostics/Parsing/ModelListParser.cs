using System.Text.Json;

namespace AiDiagnostics.Parsing;

/// <summary>解析 OpenAI 兼容 <c>GET /v1/models</c> 的响应（<c>{ data:[{id,...}] }</c>）。</summary>
internal static class ModelListParser
{
    /// <summary>读取 <c>data</c> 数组，以 <c>id</c> 原值作为模型标识。</summary>
    public static IReadOnlyList<AiModel> Parse(string json)
    {
        var result = new List<AiModel>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("/v1/models 响应缺少 data 数组。");
        }

        foreach (var m in data.EnumerateArray())
        {
            var id = ReadString(m, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            result.Add(new AiModel(id, id));
        }
        return result;
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
