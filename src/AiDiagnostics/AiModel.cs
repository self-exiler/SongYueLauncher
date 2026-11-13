namespace AiDiagnostics;

/// <summary>OpenAI 兼容 <c>GET /v1/models</c> 返回的可用模型条目（下拉列表用）。</summary>
public sealed record AiModel(string ModelId, string DisplayName)
{
    /// <summary>传给 <c>chat/completions</c> 的 <c>model</c> 字段（即 <c>id</c> 原值）。</summary>
    public string QualifiedId => ModelId;

    public override string ToString() => DisplayName;
}

/// <summary>一次分析的结果。</summary>
public sealed record AiAnswer(bool Success, string Text);
