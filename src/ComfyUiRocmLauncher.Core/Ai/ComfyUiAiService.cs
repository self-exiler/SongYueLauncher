using AiDiagnostics;
using AiLogDiagnostics;

namespace ComfyUiRocmLauncher.Core.Ai;

/// <summary>
/// AI 智能分析的宿主门面（SRS v3.5 FR-5.6~5.9）：把 Core 侧 DTO 与 <see cref="DiagnosisService"/> 组装起来。
/// 界面层只依赖本类，既不接触 HTTP / SSE / MAF 细节，也不接触诊断库的公开类型。
/// </summary>
public sealed class ComfyUiAiService : IDisposable
{
    private readonly DiagnosisService _service;
    private readonly Func<AiApiOptions> _optionsFactory;

    /// <param name="optionsFactory">每次调用时取最新的 API 配置（含解密后的 Key）；不传则为空配置。</param>
    public ComfyUiAiService(Func<AiApiOptions>? optionsFactory = null)
    {
        _optionsFactory = optionsFactory ?? (() => new AiApiOptions());
        _service = new DiagnosisService(_optionsFactory);
    }

    /// <summary>是否已配置 BaseUrl 与 API Key（供入口与界面做引导）。</summary>
    public bool IsConfigured() => _optionsFactory().IsConfigured;

    /// <summary>
    /// 用表单里「尚未保存」的 BaseUrl / Key 测试 <c>/v1/models</c> 连通性（FR-5.13）。
    /// 走临时客户端，不改全局配置；界面层因此不需要直接引用诊断库类型。
    /// </summary>
    public static Task<(bool Ok, string Message)> TestConnectionAsync(
        string baseUrl, string apiKey, int timeoutMs = 30_000, CancellationToken cancellationToken = default) =>
        DiagnosisService.TestConnectionAsync(baseUrl, apiKey, timeoutMs, cancellationToken);

    /// <summary>列举当前 API 可用的模型。</summary>
    public async Task<IReadOnlyList<AiModelOption>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var models = await _service.ListModelsAsync(cancellationToken).ConfigureAwait(false);
        return models.Select(m => new AiModelOption(m.QualifiedId, m.DisplayName)).ToList();
    }

    /// <summary>把错误日志交给 ComfyUI 诊断 agent 分析；正文增量与状态提示分开回调。</summary>
    public async Task<AiAnswerResult> AskAsync(
        ErrorLogExtraction extraction,
        string modelId,
        string? comfyUiDir,
        string? pythonExe,
        Action<string>? onDelta = null,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default)
    {
        var answer = await _service.AskAsync(
            ComfyUiDiagnosis.ToDiagnosis(extraction), modelId, comfyUiDir, pythonExe,
            onDelta, onStatus, cancellationToken).ConfigureAwait(false);
        return new AiAnswerResult(answer.Success, answer.Text);
    }

    /// <summary>
    /// 从日志环形缓冲抓取错误材料并按三类归并分组（SRS v2.0 FR-5.7/5.11）。
    /// 扫描与归并在 <c>AiLogDiagnostics</c> 中完成，业务关键词/噪声词/预算由 <see cref="DiagnosisProfile"/> 注入。
    /// </summary>
    public static ErrorLogExtraction ExtractErrors(IEnumerable<string> lines, int maxBytes = 12_000) =>
        ComfyUiDiagnosis.FromDiagnosis(DiagnosisService.Scan(lines, maxBytes));

    public void Dispose() => _service.Dispose();
}
