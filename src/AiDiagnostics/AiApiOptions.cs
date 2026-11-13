namespace AiDiagnostics;

/// <summary>
/// 自购 OpenAI 兼容 API 的连接参数（SRS v3.5 FR-5.6/5.8/5.9）。
/// 本类型只承载内存中的明文凭据；落盘加密由宿主（DPAPI）负责，库不接触磁盘与注册表。
/// </summary>
public sealed record AiApiOptions
{
    /// <summary>API 根地址，如 <c>https://api.example.com/v1</c>；末尾斜杠与缺失的 <c>/v1</c> 由客户端归一化。</summary>
    public string BaseUrl { get; init; } = string.Empty;

    /// <summary>Bearer 凭据明文：只在内存中存在，不写日志、不进错误文案。</summary>
    public string ApiKey { get; init; } = string.Empty;

    /// <summary>是否允许携带 <c>tools</c>（联网查证工具循环）。</summary>
    public bool EnableTools { get; init; } = true;

    /// <summary>模型列举超时。</summary>
    public int ModelsTimeoutMs { get; init; } = 30_000;

    /// <summary>单次分析超时（含全部工具轮次）。</summary>
    public int AnswerTimeoutMs { get; init; } = 10 * 60_000;

    /// <summary>采样温度：故障排查要稳定复现，取低值。</summary>
    public double Temperature { get; init; } = 0.1;

    /// <summary>工具循环最大轮次（含首轮）；超出后禁用 tools 再收尾一次。</summary>
    public int MaxToolRounds { get; init; } = 2;

    /// <summary>可选的 SearXNG 兼容 JSON 搜索端点；为空时只注册 <c>webfetch</c>。</summary>
    public string SearchEndpoint { get; init; } = string.Empty;

    /// <summary>可选：搜索端点的 Bearer 凭据明文。</summary>
    public string SearchApiKey { get; init; } = string.Empty;

    /// <summary>单次 webfetch 超时。</summary>
    public int FetchTimeoutMs { get; init; } = 20_000;

    /// <summary>BaseUrl 与 Key 都齐备才算已配置。</summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(ApiKey);
}
