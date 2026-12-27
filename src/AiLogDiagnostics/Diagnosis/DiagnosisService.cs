using AiDiagnostics;
using AiDiagnostics.Agents;
using AiDiagnostics.Logs;
using Microsoft.Extensions.AI;

namespace AiLogDiagnostics;

/// <summary>
/// AI 日志诊断功能模块门面：扫描与归并、内嵌系统提示词、提问组装，以及经 MAF <see cref="AgentRuntime"/> 运行。
/// 模型列举、流式对话、工具循环与上游不支持 tools 的自动降级全部由 AiAgent.Core（MAF + OpenAI SDK）承担。
/// </summary>
public sealed class DiagnosisService : IDisposable
{
    private readonly AgentRuntime _runtime;
    private readonly Func<AiApiOptions> _optionsFactory;

    public DiagnosisService(
        Func<AiApiOptions>? optionsFactory = null,
        Func<AiApiOptions, IChatClient>? chatClientFactory = null,
        HttpMessageHandler? transportHandler = null)
    {
        _optionsFactory = optionsFactory ?? (() => new AiApiOptions());
        _runtime = new AgentRuntime(_optionsFactory, chatClientFactory, transportHandler);
    }

    public bool IsConfigured() => _optionsFactory().IsConfigured;

    public static async Task<(bool Ok, string Message)> TestConnectionAsync(
        string baseUrl, string apiKey, int timeoutMs = 30_000, CancellationToken cancellationToken = default,
        HttpMessageHandler? transportHandler = null)
    {
        try
        {
            var options = new AiApiOptions { BaseUrl = baseUrl, ApiKey = apiKey, ModelsTimeoutMs = timeoutMs };
            using var runtime = new AgentRuntime(() => options, transportHandler: transportHandler);
            var models = await runtime.ListModelsAsync(cancellationToken).ConfigureAwait(false);
            return (true, $"连接成功，共 {models.Count} 个可用模型。");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException
            or OperationCanceledException or System.Text.Json.JsonException)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>列举当前 API 可用模型（<c>/v1/models</c>，经 OpenAI SDK 归一化与错误折算）。</summary>
    public Task<IReadOnlyList<AiModel>> ListModelsAsync(CancellationToken cancellationToken = default) =>
        _runtime.ListModelsAsync(cancellationToken);

    /// <summary>从日志环形缓冲抓取错误材料并按三类归并分组。</summary>
    public static DiagnosisScanResult Scan(IEnumerable<string> lines, int maxBytes = 12_000)
    {
        var options = DiagnosisProfile.ScanOptions;
        if (maxBytes != options.MaxBytes) options = options with { MaxBytes = maxBytes };
        var result = LogErrorScanner.Scan(lines, options);
        return new DiagnosisScanResult(
            result.Groups.Select(g => new DiagnosisGroup(
                g.Title, MapKind(g.Kind), g.Count, g.FirstLine, g.LastLine, g.Representative.Text)).ToList(),
            result.TotalLines,
            result.Truncated)
        {
            ErrorLineCount = result.ErrorLineCount,
            WarningLineCount = result.WarningLineCount,
            DroppedBlockCount = result.DroppedBlockCount,
        };
    }

    private static DiagnosisGroupKind MapKind(LogErrorKind kind) => kind switch
    {
        LogErrorKind.PythonInterpreter => DiagnosisGroupKind.PythonInterpreter,
        LogErrorKind.Error => DiagnosisGroupKind.Error,
        _ => DiagnosisGroupKind.Warning,
    };

    /// <summary>
    /// 把错误日志材料交给诊断 agent 分析：正文增量进 <paramref name="onDelta"/>，状态提示进 <paramref name="onStatus"/>。
    /// 失败时把失败原因与已流出的部分正文合并进 Text（与原 HTTP 客户端契约一致），取消仍抛 <see cref="OperationCanceledException"/>。
    /// </summary>
    public async Task<AiAnswer> AskAsync(
        DiagnosisScanResult extraction,
        string modelId,
        string? comfyUiDir,
        string? pythonExe,
        Action<string>? onDelta = null,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default)
    {
        var result = await _runtime.RunAsync(
            DiagnosisProfile.CreateAgentSpec(),
            modelId,
            DiagnosisProfile.BuildPrompt(extraction, comfyUiDir, pythonExe),
            onDelta,
            onStatus,
            cancellationToken).ConfigureAwait(false);
        if (result.Success) return new AiAnswer(true, result.Text);

        var failure = result.Error ?? "API 请求失败。";
        var text = result.Text.Length > 0 ? $"{failure}\n\n已收到的部分内容：\n{result.Text}" : failure;
        return new AiAnswer(false, text);
    }

    public void Dispose() => _runtime.Dispose();
}