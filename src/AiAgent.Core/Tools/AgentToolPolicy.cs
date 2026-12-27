using System.Text.Json;
using AiDiagnostics.Tools;
using Microsoft.Extensions.AI;

namespace AiDiagnostics.Agents;

/// <summary>
/// 工具安全策略：内置白名单固定写在底座内，不开放给外部技能清单或模型覆写。
/// 网络工具复用既有 SSRF 防护实现；工具结果一律作为数据返回，绝不直接成为回答正文。
/// </summary>
public static class AgentToolPolicy
{
    public const string WebFetchName = "webfetch";
    public const string WebSearchName = "websearch";

    /// <summary>框架允许的内置工具名（外部 skill 只能声明子集，不能扩容）。</summary>
    public static IReadOnlySet<string> BuiltInNames { get; } =
        new HashSet<string>([WebFetchName, WebSearchName], StringComparer.OrdinalIgnoreCase);

    public static bool IsAllowed(string name) => BuiltInNames.Contains(name);

    /// <summary>按当前配置创建 MAF/MEAI 工具函数；未配置搜索端点时不注册 websearch。</summary>
    public static IReadOnlyList<AIFunction> CreateBuiltInFunctions(AiApiOptions options)
    {
        // 注意必须 async + await：工具要活到请求结束才释放，同步 lambda 返回 Task 时会立刻 Dispose。
        var functions = new List<AIFunction>
        {
            AIFunctionFactory.Create(
                async (string url, CancellationToken ct) =>
                {
                    using var fetch = new WebFetchTool(options.FetchTimeoutMs);
                    return await fetch.ExecuteAsync(JsonSerializer.Serialize(new { url }), ct).ConfigureAwait(false);
                },
                WebFetchName,
                "抓取一个公开 http/https 页面并提取纯文本，用于查证官方文档或 Issue。禁止用于访问本机或内网地址。"),
        };

        if (!string.IsNullOrWhiteSpace(options.SearchEndpoint))
        {
            functions.Add(AIFunctionFactory.Create(
                async (string query, CancellationToken ct) =>
                {
                    using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                    var search = new WebSearchTool(http, options.SearchEndpoint, options.SearchApiKey, options.FetchTimeoutMs);
                    return await search.ExecuteAsync(JsonSerializer.Serialize(new { query }), ct).ConfigureAwait(false);
                },
                WebSearchName,
                "搜索公开网页，返回前 5 条结果的标题、URL 与摘要。仅在确实拿不准某个报错时使用。"));
        }
        return functions;
    }
}
