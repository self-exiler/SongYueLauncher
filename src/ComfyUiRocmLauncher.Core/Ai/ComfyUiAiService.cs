using AiDiagnostics;
using AiDiagnostics.Logs;

namespace ComfyUiRocmLauncher.Core.Ai;

/// <summary>
/// AI 智能分析的宿主门面（SRS v3.5 FR-5.6~5.9）：把 ComfyUI 领域画像与通用 <see cref="AiDiagnosticsClient"/> 组装起来。
/// 界面层只依赖本类，既不接触 HTTP / SSE / 工具循环细节，也不接触诊断库的公开类型。
/// </summary>
public sealed class ComfyUiAiService : IDisposable
{
    private readonly AiDiagnosticsClient _client;
    private readonly Func<AiApiOptions> _optionsFactory;

    /// <param name="optionsFactory">每次调用时取最新的 API 配置（含解密后的 Key）；不传则为空配置。</param>
    public ComfyUiAiService(Func<AiApiOptions>? optionsFactory = null)
    {
        _optionsFactory = optionsFactory ?? (() => new AiApiOptions());
        _client = new AiDiagnosticsClient(_optionsFactory);
    }

    /// <summary>是否已配置 BaseUrl 与 API Key（供入口与界面做引导）。</summary>
    public bool IsConfigured() => _optionsFactory().IsConfigured;

    /// <summary>
    /// 用表单里「尚未保存」的 BaseUrl / Key 测试 <c>/v1/models</c> 连通性（FR-5.13）。
    /// 走临时客户端，不改全局配置；界面层因此不需要直接引用 AiDiagnostics 类型。
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestConnectionAsync(
        string baseUrl, string apiKey, int timeoutMs = 30_000, CancellationToken cancellationToken = default)
    {
        try
        {
            var options = new AiApiOptions
            {
                BaseUrl = baseUrl,
                ApiKey = apiKey,
                ModelsTimeoutMs = timeoutMs,
            };
            using var client = new AiDiagnosticsClient(() => options);
            var models = await client.ListModelsAsync(cancellationToken).ConfigureAwait(false);
            return (true, $"连接成功，共 {models.Count} 个可用模型。");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException
            or OperationCanceledException or System.Text.Json.JsonException)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>列举当前 API 可用的模型。</summary>
    public async Task<IReadOnlyList<AiModelOption>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var models = await _client.ListModelsAsync(cancellationToken).ConfigureAwait(false);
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
        var answer = await _client.AskAsync(
            new AiRequest
            {
                Prompt = ComfyUiDiagnosis.BuildPrompt(extraction, comfyUiDir, pythonExe),
                ModelId = modelId,
                Agent = ComfyUiDiagnosis.Agent,
                UseTools = true,
            },
            onDelta,
            onStatus,
            cancellationToken).ConfigureAwait(false);
        return new AiAnswerResult(answer.Success, answer.Text);
    }

    /// <summary>
    /// 从日志环形缓冲抓取错误材料并按三类归并分组（SRS v2.0 FR-5.7/5.11）。
    /// 扫描与归并在 <see cref="LogErrorScanner"/> / <see cref="ErrorGrouper"/>，关键词/噪声词/预算由 <see cref="ComfyUiDiagnosis.ScanOptions"/> 注入。
    /// </summary>
    public static ErrorLogExtraction ExtractErrors(IEnumerable<string> lines, int maxBytes = 12_000)
    {
        var options = ComfyUiDiagnosis.ScanOptions;
        if (maxBytes != options.MaxBytes) options = options with { MaxBytes = maxBytes };

        var result = LogErrorScanner.Scan(lines, options);
        return new ErrorLogExtraction(
            result.Groups.Select(g => new ErrorGroupView(
                g.Title, MapKind(g.Kind), g.Count, g.FirstLine, g.LastLine, g.Representative.Text)).ToList(),
            result.TotalLines,
            result.Truncated)
        {
            ErrorLineCount = result.ErrorLineCount,
            WarningLineCount = result.WarningLineCount,
            DroppedBlockCount = result.DroppedBlockCount,
        };
    }

    /// <summary>显式映射取代数值强转：两个枚举只靠书写顺序同步，任何一边重排都会静默错分类（审查候选 7 的雷点）。</summary>
    private static ErrorGroupKind MapKind(LogErrorKind kind) => kind switch
    {
        LogErrorKind.PythonInterpreter => ErrorGroupKind.PythonInterpreter,
        LogErrorKind.Error => ErrorGroupKind.Error,
        _ => ErrorGroupKind.Warning,
    };

    public void Dispose() => _client.Dispose();
}
