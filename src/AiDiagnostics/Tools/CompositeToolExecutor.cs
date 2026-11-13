using System.Text.Json;

namespace AiDiagnostics.Tools;

/// <summary>
/// 按工具名分发到 webfetch / websearch（SRS v3.5 FR-5.12）。
/// 未知工具名与工具异常都折算成一条 JSON 错误回传给模型，绝不抛到客户端把整次分析打断；
/// 用户主动取消（cancellationToken）仍照常冒泡。
/// </summary>
internal sealed class CompositeToolExecutor : IToolExecutor, IDisposable
{
    private readonly WebFetchTool _fetch;
    private readonly WebSearchTool? _search;

    public CompositeToolExecutor(AiApiOptions options, HttpMessageHandler handler)
    {
        _fetch = new WebFetchTool(handler, options.FetchTimeoutMs);
        if (!string.IsNullOrWhiteSpace(options.SearchEndpoint))
        {
            _search = new WebSearchTool(handler, options.SearchEndpoint, options.SearchApiKey);
        }
        Definitions = ToolCatalog.Build(options);
    }

    public IReadOnlyList<ToolDefinition> Definitions { get; }

    public async Task<string> ExecuteAsync(string name, string argumentsJson, CancellationToken cancellationToken)
    {
        try
        {
            return name switch
            {
                ToolCatalog.WebFetchName => await _fetch.ExecuteAsync(argumentsJson, cancellationToken).ConfigureAwait(false),
                ToolCatalog.WebSearchName when _search is not null =>
                    await _search.ExecuteAsync(argumentsJson, cancellationToken).ConfigureAwait(false),
                _ => JsonSerializer.Serialize(new { error = $"未知工具 {name}；请直接依据现有信息作答。" }),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
            or InvalidOperationException or OperationCanceledException or UriFormatException)
        {
            return JsonSerializer.Serialize(new { error = $"工具调用失败：{ex.Message}" });
        }
    }

    public void Dispose()
    {
        _fetch.Dispose();
        _search?.Dispose();
    }
}
