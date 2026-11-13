using System.Text.Json.Nodes;

namespace AiDiagnostics.Tools;

/// <summary>一个 function calling 工具的定义（名称、说明、JSON Schema 字符串）。</summary>
internal sealed record ToolDefinition(string Name, string Description, string ParametersJson);

/// <summary>工具执行抽象：客户端只按名字取结果，不关心工具如何联网。</summary>
internal interface IToolExecutor
{
    /// <summary>本轮注册给模型的工具定义。</summary>
    IReadOnlyList<ToolDefinition> Definitions { get; }

    /// <summary>执行一个工具调用，返回将作为 <c>tool</c> message 内容的 JSON 文本。</summary>
    Task<string> ExecuteAsync(string name, string argumentsJson, CancellationToken cancellationToken);
}

/// <summary>
/// 工具目录（SRS v3.5 FR-5.12）：只暴露 webfetch 与可选 websearch，绝不提供文件读取 / shell。
/// 未配置搜索端点时 websearch 不注册——避免出现一个必然失败的诱导性工具。
/// </summary>
internal static class ToolCatalog
{
    public const string WebFetchName = "webfetch";
    public const string WebSearchName = "websearch";

    private const string FetchSchema = """
        {"type":"object","properties":{"url":{"type":"string","description":"要抓取的 http 或 https 页面 URL"}},"required":["url"]}
        """;

    private const string SearchSchema = """
        {"type":"object","properties":{"query":{"type":"string","description":"搜索关键词（用于查证报错信息或官方文档）"}},"required":["query"]}
        """;

    public static IReadOnlyList<ToolDefinition> Build(AiApiOptions options)
    {
        var defs = new List<ToolDefinition>
        {
            new(WebFetchName, "抓取一个公开 http/https 页面并提取纯文本，用于查证官方文档或 Issue。禁止用于访问本机或内网地址。", FetchSchema),
        };
        if (!string.IsNullOrWhiteSpace(options.SearchEndpoint))
        {
            defs.Add(new(WebSearchName, "搜索公开网页，返回前 5 条结果的标题、URL 与摘要。仅在确实拿不准某个报错时使用。", SearchSchema));
        }
        return defs;
    }

    /// <summary>把工具定义序列化成 OpenAI <c>tools</c> 数组。</summary>
    public static JsonArray ToJsonArray(IReadOnlyList<ToolDefinition> defs)
    {
        var arr = new JsonArray();
        foreach (var d in defs)
        {
            arr.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = d.Name,
                    ["description"] = d.Description,
                    ["parameters"] = JsonNode.Parse(d.ParametersJson),
                },
            });
        }
        return arr;
    }
}
