using AiDiagnostics.Agents;

namespace AiDiagnostics;

/// <summary>一次分析请求：已渲染的 prompt + 模型 + 人设（system prompt）。</summary>
public sealed record AiRequest
{
    /// <summary>完整提问文本，作为 <c>user</c> message 发送（不受命令行长度限制）。</summary>
    public required string Prompt { get; init; }

    /// <summary>模型 id（<c>/v1/models</c> 的 <c>id</c>，原样传给 <c>model</c> 字段）。</summary>
    public required string ModelId { get; init; }

    /// <summary>本次使用的人设：system prompt 由宿主注入。</summary>
    public required AiAgentProfile Agent { get; init; }

    /// <summary>
    /// 本轮是否允许携带联网查证 <c>tools</c>。为 false 时请求不带 tools，整次纯离线；
    /// 工具定义与执行器的安全边界固定写在库内，不受此开关影响。
    /// </summary>
    public bool UseTools { get; init; }
}
