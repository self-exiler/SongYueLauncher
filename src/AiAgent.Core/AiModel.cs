namespace AiDiagnostics;

/// <summary>
/// OpenAI 兼容 <c>GET /v1/models</c> 返回的可用模型条目（下拉列表用）。
/// <c>ModelId</c> 即 <c>id</c> 原值，直接作为 <c>chat/completions</c> 的 <c>model</c> 字段。
/// </summary>
public sealed record AiModel(string ModelId, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>一次分析的结果。</summary>
public sealed record AiAnswer(bool Success, string Text);
