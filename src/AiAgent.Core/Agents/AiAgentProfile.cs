namespace AiDiagnostics.Agents;

/// <summary>
/// 分析人设：宿主可变的字段（标识、说明、system prompt）。
/// v3.5 起它只作为 <c>chat/completions</c> 的 system message 载体，
/// 不再序列化成任何 CLI 配置；采样温度与工具权限由库固定，不提供覆写入口。
/// </summary>
public sealed record AiAgentProfile
{
    /// <summary>人设标识（供宿主识别与日志，不发送给 API）。</summary>
    public string Id { get; init; } = "diagnostics-analyst";

    /// <summary>人设说明（不发送给 API）。</summary>
    public string Description { get; init; } = "Read-only diagnostics analyst.";

    /// <summary>system prompt：角色设定、工作方式与回答结构。</summary>
    public required string SystemPrompt { get; init; }
}
